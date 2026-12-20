using VRoidDiva.Game;

namespace VRoidDiva.Mod;

/// <summary>
/// Picks module IDs, item numbers and costume IDs that nothing else uses: not the game (stock and
/// DLC tables), not other installed mods, and not the mod's other avatars.
///
/// Module IDs stay below 2000: the game crashes at start-up with higher module IDs unless a
/// recent DIVA Mod Loader (0.0.11+, which includes the Eden "Module ID Patch") is installed.
/// New IDs are taken right above the highest stock ID, the way hand-made module mods do.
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

    public int OtherModTables { get; private set; }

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

        string modsDirectory = Path.GetDirectoryName(Path.GetFullPath(modDirectory).TrimEnd(Path.DirectorySeparatorChar, '/'));
        if (modsDirectory != null && Directory.Exists(modsDirectory))
        {
            foreach (string mod in Directory.GetDirectories(modsDirectory))
            {
                if (Path.GetFullPath(mod).TrimEnd(Path.DirectorySeparatorChar, '/')
                    .Equals(Path.GetFullPath(modDirectory).TrimEnd(Path.DirectorySeparatorChar, '/'), StringComparison.OrdinalIgnoreCase))
                    continue;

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
                    $"{ids.OtherModTables} tables from other mods");
        return ids;
    }

    /// <summary>Marks IDs one of this mod's avatars already holds.</summary>
    public void Reserve(AvatarManifest manifest, string prefix)
    {
        mModules.Add(manifest.ModuleId);
        Set(mItems, prefix).Add(manifest.ItemNumber);
        Set(mCostumes, prefix).Add(manifest.CostumeId);
    }

    public bool IsModuleFree(int id) => id > 0 && id <= MaxModuleId && !mModules.Contains(id);
    public bool IsItemFree(string prefix, int id) => id > 0 && !Set(mItems, prefix).Contains(id);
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
