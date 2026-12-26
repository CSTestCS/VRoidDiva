using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Objects;
using VRoidDiva.Convert;
using VRoidDiva.Game;

namespace VRoidDiva.Mod;

/// <summary>
/// Picks module IDs, item numbers and costume IDs that nothing else uses: not the game (stock and
/// DLC tables), not other installed mods, and not the mod's other avatars.
///
/// Module IDs stay below 2000: the game crashes at start-up with higher module IDs unless a
/// recent DIVA Mod Loader (0.0.11+, which includes the Eden "Module ID Patch") is installed.
/// New IDs are taken right above the highest stock ID, the way hand-made module mods do.
///
/// Object set, object and texture IDs are small numbers too: the game's object database stores
/// object and set IDs as 16-bit values and sizes its lookup tables by the highest ID, so hash
/// IDs (as used by newer DIVA games) crash Mega Mix+ while it loads its databases.
/// </summary>
public sealed class IdAllocator
{
    public const int MaxModuleId = 1999;
    public const int MaxCostumeId = 998; // written as COS_{id + 1:D3}

    private readonly HashSet<int> mModules = new();
    private readonly Dictionary<string, HashSet<int>> mItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<int>> mCostumes = new(StringComparer.OrdinalIgnoreCase);
    private int mStockModuleMax;
    private readonly Dictionary<string, int> mStockItemMax = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> mStockCostumeMax = new(StringComparer.OrdinalIgnoreCase);

    public const int MaxObjectId = 0xFFFE;

    private readonly HashSet<int> mObjectSets = new();
    private readonly HashSet<int> mObjects = new();
    private readonly HashSet<int> mTextures = new();
    private int mStockObjectSetMax, mStockObjectMax, mStockTextureMax;

    public int OtherModTables { get; private set; }

    private readonly HashSet<int> mSpriteSets = new();
    private readonly HashSet<int> mSprites = new(); // sprite and sprite texture entries share one ID space
    private int mStockSpriteSetMax, mStockSpriteMax;

    /// <summary>Adds a sprite database (spr_db.bin); small IDs like the object databases.</summary>
    public void AddSpriteDatabase(SpriteDatabase database, bool stock)
    {
        foreach (var set in database.SpriteSets)
        {
            if (set.Id <= int.MaxValue)
            {
                mSpriteSets.Add((int)set.Id);
                if (stock && set.Id < 0x00FFFFFF)
                    mStockSpriteSetMax = Math.Max(mStockSpriteSetMax, (int)set.Id);
            }

            foreach (uint id in set.Sprites.Select(x => x.Id).Concat(set.Textures.Select(x => x.Id)))
            {
                if (id > int.MaxValue)
                    continue;
                mSprites.Add((int)id);
                if (stock && id < 0x00FFFFFF)
                    mStockSpriteMax = Math.Max(mStockSpriteMax, (int)id);
            }
        }
    }

    public bool AreSpriteIdsFree(ModuleImageInfo image) =>
        image != null && !mSpriteSets.Contains((int)image.SetId) && !mSprites.Contains((int)image.SpriteId) &&
        !mSprites.Contains((int)image.TextureId);

    public int TakeSpriteSet() => TakeAbove(mSpriteSets, mStockSpriteSetMax, "sprite set");
    public int TakeSprite() => TakeAbove(mSprites, mStockSpriteMax, "sprite");

    private static int TakeAbove(HashSet<int> used, int stockMax, string what)
    {
        int id = Take(used, stockMax + 1, int.MaxValue - 1) ?? throw new InvalidOperationException($"No free {what} ID is left.");
        used.Add(id);
        return id;
    }

    /// <summary>Adds an object database (obj_db.bin); stock = true raises the floor new IDs start from.</summary>
    public void AddObjectDatabase(ObjectDatabase database, bool stock)
    {
        foreach (var set in database.ObjectSets)
        {
            mObjectSets.Add((int)set.Id);
            if (stock && set.Id <= MaxObjectId)
                mStockObjectSetMax = Math.Max(mStockObjectSetMax, (int)set.Id);
            foreach (var obj in set.Objects)
            {
                mObjects.Add((int)obj.Id);
                if (stock && obj.Id <= MaxObjectId)
                    mStockObjectMax = Math.Max(mStockObjectMax, (int)obj.Id);
            }
        }
    }

    /// <summary>Adds a texture database (tex_db.bin).</summary>
    public void AddTextureDatabase(TextureDatabase database, bool stock)
    {
        foreach (var texture in database.Textures)
        {
            if (texture.Id > int.MaxValue)
                continue;
            mTextures.Add((int)texture.Id);
            if (stock && texture.Id < 0x00FFFFFF)
                mStockTextureMax = Math.Max(mStockTextureMax, (int)texture.Id);
        }
    }

    private void AddDatabaseFile(string name, byte[] bytes, bool stock, Action<string> log)
    {
        try
        {
            if (name.EndsWith("obj_db.bin", StringComparison.OrdinalIgnoreCase))
                AddObjectDatabase(BinaryFile.Load<ObjectDatabase>(new MemoryStream(bytes)), stock);
            else if (name.EndsWith("tex_db.bin", StringComparison.OrdinalIgnoreCase))
                AddTextureDatabase(BinaryFile.Load<TextureDatabase>(new MemoryStream(bytes)), stock);
            else if (name.EndsWith("spr_db.bin", StringComparison.OrdinalIgnoreCase))
                AddSpriteDatabase(BinaryFile.Load<SpriteDatabase>(new MemoryStream(bytes)), stock);
        }
        catch (Exception e)
        {
            log?.Invoke($"Could not read {name}: {e.Message}");
        }
    }

    /// <summary>Adds a stock or DLC table (stock = true raises the floor new IDs start from).</summary>
    public void AddTable(string entryName, byte[] bytes, bool stock)
    {
        var table = TextTable.Parse(bytes);
        string name = Path.GetFileName(entryName).ToLowerInvariant();

        if (name.Contains("gm_module_id", StringComparison.Ordinal))
        {
            foreach (var (key, value) in table.Values)
            {
                if (key.StartsWith("module.", StringComparison.Ordinal) && key.EndsWith(".id", StringComparison.Ordinal) &&
                    int.TryParse(value, out int id))
                {
                    mModules.Add(id);
                    if (stock && id <= MaxModuleId)
                        mStockModuleMax = Math.Max(mStockModuleMax, id);
                }
            }
        }
        else if (name.Contains("itm_tbl", StringComparison.Ordinal) && name.Length >= 3)
        {
            string prefix = name[..3].ToUpperInvariant();
            foreach (var (key, value) in table.Values)
            {
                if (!int.TryParse(value, out int id))
                    continue;
                if (key.StartsWith("item.", StringComparison.Ordinal) && key.EndsWith(".no", StringComparison.Ordinal) && key.Count(c => c == '.') == 2)
                {
                    Set(mItems, prefix).Add(id);
                    if (stock)
                        mStockItemMax[prefix] = Math.Max(mStockItemMax.GetValueOrDefault(prefix), id);
                }
                else if (key.StartsWith("cos.", StringComparison.Ordinal) && key.EndsWith(".id", StringComparison.Ordinal) && key.Count(c => c == '.') == 2)
                {
                    Set(mCostumes, prefix).Add(id);
                    if (stock && id <= MaxCostumeId)
                        mStockCostumeMax[prefix] = Math.Max(mStockCostumeMax.GetValueOrDefault(prefix), id);
                }
            }
        }
    }

    private static HashSet<int> Set(Dictionary<string, HashSet<int>> sets, string prefix)
    {
        if (!sets.TryGetValue(prefix, out var set))
            sets[prefix] = set = new HashSet<int>();
        return set;
    }

    /// <summary>Collects the IDs of the game and of every other mod in the mods folder.</summary>
    public static IdAllocator Collect(GameData game, string modDirectory, Action<string> log)
    {
        var ids = new IdAllocator();
        foreach (var (name, bytes) in game.ArchiveTables("gm_module_tbl.farc"))
            ids.AddTable(name, bytes, true);
        foreach (var (name, bytes) in game.ArchiveTables("chritm_prop.farc"))
            ids.AddTable(name, bytes, true);
        foreach (var (name, bytes) in game.ArchiveFiles("obj_db.bin"))
            ids.AddDatabaseFile(name, bytes, true, log);
        foreach (var (name, bytes) in game.ArchiveFiles("tex_db.bin"))
            ids.AddDatabaseFile(name, bytes, true, log);
        foreach (var (name, bytes) in game.ArchiveFiles("spr_db.bin"))
            ids.AddDatabaseFile(name, bytes, true, log);

        string modsDirectory = Path.GetDirectoryName(Path.GetFullPath(modDirectory).TrimEnd(Path.DirectorySeparatorChar, '/'));
        if (modsDirectory != null && Directory.Exists(modsDirectory))
        {
            foreach (string mod in Directory.GetDirectories(modsDirectory))
            {
                if (Path.GetFullPath(mod).TrimEnd(Path.DirectorySeparatorChar, '/')
                    .Equals(Path.GetFullPath(modDirectory).TrimEnd(Path.DirectorySeparatorChar, '/'), StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (string pattern in new[] { "*obj_db.bin", "*tex_db.bin", "*spr_db.bin" })
                {
                    IEnumerable<string> files;
                    try
                    {
                        files = Directory.GetFiles(mod, pattern, SearchOption.AllDirectories);
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (string file in files)
                    {
                        try
                        {
                            ids.AddDatabaseFile(file, GameData.Unwrap(File.ReadAllBytes(file)), false, log);
                        }
                        catch (Exception e)
                        {
                            log?.Invoke($"Could not read {file}: {e.Message}");
                        }
                    }
                }

                foreach (string pattern in new[] { "*gm_module_tbl.farc", "*chritm_prop.farc" })
                {
                    IEnumerable<string> files;
                    try
                    {
                        files = Directory.GetFiles(mod, pattern, SearchOption.AllDirectories);
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (string file in files)
                    {
                        try
                        {
                            foreach (var (name, bytes) in GameData.FarcTables(File.ReadAllBytes(file)))
                                ids.AddTable(name, bytes, false);
                            ids.OtherModTables++;
                        }
                        catch (Exception e)
                        {
                            log?.Invoke($"Could not read {file}: {e.Message}");
                        }
                    }
                }
            }
        }

        log?.Invoke($"IDs in use: {ids.mModules.Count} modules (highest stock {ids.mStockModuleMax}), " +
                    $"{ids.mObjectSets.Count} object sets (highest stock {ids.mStockObjectSetMax}), " +
                    $"{ids.mObjects.Count} objects (highest stock {ids.mStockObjectMax}), " +
                    $"{ids.mTextures.Count} textures (highest stock {ids.mStockTextureMax}), " +
                    $"{ids.mSpriteSets.Count} sprite sets (highest stock {ids.mStockSpriteSetMax}), " +
                    $"{ids.OtherModTables} tables from other mods");
        return ids;
    }

    /// <summary>Marks IDs one of this mod's avatars already holds.</summary>
    public void Reserve(AvatarManifest manifest, string prefix)
    {
        mObjectSets.Add((int)manifest.ObjectSetId);
        foreach (var obj in manifest.Objects)
            mObjects.Add((int)obj.Id);
        foreach (var texture in manifest.Textures)
            mTextures.Add((int)texture.Id);
        mModules.Add(manifest.ModuleId);
        Set(mItems, prefix).Add(manifest.ItemNumber);
        foreach (var cover in manifest.CoverItems.Where(x => x.Number > 0))
            Set(mItems, prefix).Add(cover.Number);
        Set(mCostumes, prefix).Add(manifest.CostumeId);
        if (manifest.ModuleImage != null)
        {
            mSpriteSets.Add((int)manifest.ModuleImage.SetId);
            mSprites.Add((int)manifest.ModuleImage.SpriteId);
            mSprites.Add((int)manifest.ModuleImage.TextureId);
        }
    }

    public bool IsModuleFree(int id) => id > 0 && id <= MaxModuleId && !mModules.Contains(id);
    public bool IsItemFree(string prefix, int id) => id > 0 && !Set(mItems, prefix).Contains(id);

    public bool AreItemsFree(string prefix, AvatarManifest manifest) =>
        IsItemFree(prefix, manifest.ItemNumber) && manifest.CoverItems.All(x => x.Number <= 0 || IsItemFree(prefix, x.Number));
    public bool IsCostumeFree(string prefix, int id) => id > 0 && id <= MaxCostumeId && !Set(mCostumes, prefix).Contains(id);

    public int TakeModule()
    {
        int id = Take(mModules, mStockModuleMax + 1, MaxModuleId) ?? Take(mModules, 1, MaxModuleId)
                 ?? throw new InvalidOperationException($"No free module ID below {MaxModuleId + 1} is left.");
        mModules.Add(id);
        return id;
    }

    public int TakeItem(string prefix)
    {
        var used = Set(mItems, prefix);
        int id = Take(used, mStockItemMax.GetValueOrDefault(prefix) + 1, int.MaxValue - 1).Value;
        used.Add(id);
        return id;
    }

    public int TakeCostume(string prefix)
    {
        var used = Set(mCostumes, prefix);
        int id = Take(used, mStockCostumeMax.GetValueOrDefault(prefix) + 1, MaxCostumeId) ?? Take(used, 1, MaxCostumeId)
                 ?? throw new InvalidOperationException($"No free costume ID below {MaxCostumeId + 1} is left for {prefix}.");
        used.Add(id);
        return id;
    }

    public int TakeObjectSet() => TakeSmall(mObjectSets, mStockObjectSetMax, "object set");
    public int TakeObject() => TakeSmall(mObjects, mStockObjectMax, "object");

    public int TakeTexture()
    {
        int id = Take(mTextures, mStockTextureMax + 1, int.MaxValue - 1).Value;
        mTextures.Add(id);
        return id;
    }

    private static int TakeSmall(HashSet<int> used, int stockMax, string what)
    {
        int id = Take(used, stockMax + 1, MaxObjectId) ?? Take(used, 1, MaxObjectId)
                 ?? throw new InvalidOperationException($"No free {what} ID is left.");
        used.Add(id);
        return id;
    }

    /// <summary>
    /// Gives the converted object set, its objects and its textures free IDs (the converter
    /// names them with hashes) and updates every reference to the texture IDs.
    /// </summary>
    public static void AssignObjectIds(ConvertResult result, AvatarManifest manifest, IdAllocator ids, int fallbackSlot)
    {
        var objectSet = result.ObjectSet;
        int next = 0;
        int SetId() => ids?.TakeObjectSet() ?? 0x7000 + fallbackSlot;
        int ObjectId() => ids?.TakeObject() ?? 0x8000 + fallbackSlot * 4 + next++;
        int textureFallback = 0x00F00000 + fallbackSlot * 256;
        int TextureId() => ids?.TakeTexture() ?? textureFallback++;

        manifest.ObjectSetId = (uint)SetId();
        foreach (var obj in objectSet.Objects)
            obj.Id = (uint)ObjectId();

        var map = new Dictionary<uint, uint>();
        foreach (var texture in objectSet.TextureSet.Textures)
        {
            uint id = (uint)TextureId();
            map[texture.Id] = id;
            texture.Id = id;
        }

        foreach (var materialTexture in objectSet.Objects.SelectMany(x => x.Materials).SelectMany(x => x.MaterialTextures))
        {
            if (map.TryGetValue(materialTexture.TextureId, out uint id))
                materialTexture.TextureId = id;
        }

        objectSet.TextureIds.Clear();
        objectSet.TextureIds.AddRange(objectSet.TextureSet.Textures.Select(x => x.Id));
    }

    private static int? Take(HashSet<int> used, int from, int to)
    {
        for (int id = Math.Max(1, from); id <= to; id++)
        {
            if (!used.Contains(id))
                return id;
        }

        return null;
    }
}
