using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MikuMikuLibrary.Hashes;
using VRoidDiva.Convert;
using VRoidDiva.Game;
using VRoidDiva.Mod;
using VRoidDiva.Vrm;

namespace VRoidDiva;

public sealed class AvatarSettings
{
    public string Name;
    public string Character = "MIKU";
    public int MaxTextureSize = 2048;
    public float LipSync = 1.0f;
    public float Expressions = 1.0f;
    public float Blink = 1.0f;
    public MaterialSettings Materials = new();
    public PhysicsSettings Physics = new();
    public List<string> Warnings = new(); // lines of the settings file that could not be used

    /// <summary>
    /// The value part of "key = value": without quotes, without a "#" comment and without a
    /// description after it (copied from the README: separated by a tab or two or more spaces).
    /// Single-word settings keep only their first word.
    /// </summary>
    public static string CleanValue(string raw, bool singleWord)
    {
        string value = raw;
        int hash = value.IndexOf('#');
        if (hash >= 0)
            value = value[..hash];
        value = value.Trim();
        var gap = System.Text.RegularExpressions.Regex.Match(value, @"\t|\s{2,}");
        if (gap.Success)
            value = value[..gap.Index];
        value = value.Trim().Trim('"').Trim();
        if (singleWord)
        {
            int space = value.IndexOfAny(new[] { ' ', '\t' });
            if (space > 0)
                value = value[..space];
        }

        return value;
    }

    /// <summary>Reads avatars/&lt;model&gt;.txt (optional): "name = ...", "character = RIN", "texture_size = 1024".</summary>
    public static AvatarSettings Load(string vrmPath, string fallbackName)
    {
        var settings = new AvatarSettings { Name = fallbackName, Materials = MaterialSettings.Load(MaterialSettings.PathFor(vrmPath)) };
        string path = Path.ChangeExtension(vrmPath, ".txt");
        if (!File.Exists(path))
            return settings;

        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            int equals = line.IndexOf('=');
            if (equals <= 0)
                continue;
            string key = line[..equals].Trim().ToLowerInvariant();
            string value = CleanValue(line[(equals + 1)..], key != "name");
            switch (key)
            {
                case "name":
                    if (value.Length > 0)
                        settings.Name = value;
                    break;
                case "character":
                    if (Game.Character.All.Any(x => x.Name.Equals(value, StringComparison.OrdinalIgnoreCase) ||
                                                    x.Prefix.Equals(value, StringComparison.OrdinalIgnoreCase)))
                        settings.Character = Game.Character.Find(value).Name;
                    else
                        settings.Warnings.Add($"character = {value}: not a character name, using {settings.Character}");
                    break;
                case "lip_sync":
                    if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lipSync))
                        settings.LipSync = Math.Clamp(lipSync, 0, 3);
                    else if (value.Equals("off", StringComparison.OrdinalIgnoreCase))
                        settings.LipSync = 0;
                    else
                        settings.Warnings.Add($"lip_sync = {value}: not a number or off, ignored");
                    break;
                case "expressions":
                case "blink":
                    {
                        float amount;
                        if (value.Equals("off", StringComparison.OrdinalIgnoreCase))
                            amount = 0;
                        else if (!float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out amount))
                        {
                            settings.Warnings.Add($"{key} = {value}: not a number or off, ignored");
                            break;
                        }
                        amount = Math.Clamp(amount, 0, 2);
                        if (key == "blink")
                            settings.Blink = amount;
                        else
                            settings.Expressions = amount;
                    }
                    break;
                case "bust_range":
                    if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float bustRange))
                        settings.Physics.BustRange = Math.Clamp(bustRange, 1, 90);
                    else
                        settings.Warnings.Add($"bust_range = {value}: not a number of degrees, ignored");
                    break;
                case "skirt_flare":
                    if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float flare))
                        settings.Physics.SkirtFlare = Math.Clamp(flare, 0, 60);
                    else
                        settings.Warnings.Add($"skirt_flare = {value}: not a number of degrees, ignored");
                    break;
                case "hair_weight":
                case "hair_stiffness":
                case "skirt_weight":
                case "skirt_stiffness":
                case "other_weight":
                case "other_stiffness":
                case "bust_weight":
                case "bust_stiffness":
                case "collision_size":
                    if (!float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float factor))
                        settings.Warnings.Add($"{key} = {value}: not a number, ignored");
                    else
                    {
                        factor = Math.Clamp(factor, 0, key == "collision_size" ? 3 : 5);
                        var p = settings.Physics;
                        switch (key)
                        {
                            case "hair_weight": p.HairWeight = factor; break;
                            case "hair_stiffness": p.HairStiffness = factor; break;
                            case "skirt_weight": p.SkirtWeight = factor; break;
                            case "skirt_stiffness": p.SkirtStiffness = factor; break;
                            case "other_weight": p.OtherWeight = factor; break;
                            case "other_stiffness": p.OtherStiffness = factor; break;
                            case "bust_weight": p.BustWeight = factor; break;
                            case "bust_stiffness": p.BustStiffness = factor; break;
                            default: p.CollisionSize = factor; break;
                        }
                    }
                    break;
                default:
                    settings.Warnings.Add($"'{key}' is not a setting VRoidDiva knows, ignored");
                    break;
                case "texture_size":
                    if (int.TryParse(value, out int size) && size >= 256)
                        settings.MaxTextureSize = Math.Min(4096, size);
                    else
                        settings.Warnings.Add($"texture_size = {value}: not a size of 256 or more, ignored");
                    break;
            }
        }

        return settings;
    }

    public override string ToString() =>
        $"{Name}|{Character}|{MaxTextureSize}|{LipSync.ToString(System.Globalization.CultureInfo.InvariantCulture)}|" +
        $"{Expressions.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{Blink.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{Physics}|" +
        System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Materials.Canonical())));
}

public static class Program
{
    public const string ConverterVersion = "1.0.0";

    /// <summary>The commit the converter was built from, so logs show which download is installed.</summary>
    public static string BuildId =>
        typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(x => x.Key == "BuildId")?.Value ?? "dev";
    private const int MaxSlots = 400;

    private static StreamWriter sLog;

    private static void Log(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        sLog?.WriteLine(line);
        sLog?.Flush();
        Console.WriteLine(line);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static bool sQuiet;

    private static void ShowError(string text)
    {
        Log("ERROR: " + text);
        if (sQuiet || !OperatingSystem.IsWindows())
            return;
        try
        {
            MessageBoxW(IntPtr.Zero, text, "VRoidDiva", 0x30 /* MB_ICONWARNING */ | 0x40000 /* MB_TOPMOST */);
        }
        catch
        {
            // No UI available.
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        string modDirectory = null, gameDirectory = null;
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mod" when i + 1 < args.Length:
                    modDirectory = args[++i];
                    break;
                case "--game" when i + 1 < args.Length:
                    gameDirectory = args[++i];
                    break;
                case "--force":
                    force = true;
                    break;
                case "--quiet":
                    sQuiet = true;
                    break;
            }
        }

        // Default layout: <game>/mods/VRoidDiva/converter/VRoidDivaConverter.exe
        modDirectory ??= Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        gameDirectory ??= Path.GetFullPath(Path.Combine(modDirectory, "..", ".."));

        Directory.CreateDirectory(modDirectory);
        try
        {
            sLog = new StreamWriter(Path.Combine(modDirectory, "VRoidDiva.log"), false, new UTF8Encoding(false));
        }
        catch
        {
            // Log file locked: continue without it.
        }

        Log($"VRoidDiva converter {ConverterVersion} (build {BuildId})");
        Log($"Mod folder:  {modDirectory}");
        Log($"Game folder: {gameDirectory}");

        try
        {
            return Run(modDirectory, gameDirectory, force);
        }
        catch (Exception e)
        {
            Log(e.ToString());
            ShowError($"VRoidDiva could not update the avatar modules:\n\n{e.Message}\n\nDetails are in {Path.Combine(modDirectory, "VRoidDiva.log")}");
            return 1;
        }
        finally
        {
            sLog?.Dispose();
            // Starts where everything was up to date overwrite VRoidDiva.log; the last log in which
            // an avatar was converted is kept as well.
            if (sConverted)
            {
                try
                {
                    File.Copy(Path.Combine(modDirectory, "VRoidDiva.log"), Path.Combine(modDirectory, "VRoidDiva-last-conversion.log"), true);
                }
                catch
                {
                    // not essential
                }
            }
        }
    }

    private static bool sConverted;

    public static int Run(string modDirectory, string gameDirectory, bool force)
    {
        string avatarDirectory = Path.Combine(modDirectory, "avatars");
        Directory.CreateDirectory(avatarDirectory);

        var vrmFiles = Directory.GetFiles(avatarDirectory, "*.vrm", SearchOption.TopDirectoryOnly)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        // Existing manifests (converted avatars).
        var manifests = new Dictionary<string, AvatarManifest>(StringComparer.OrdinalIgnoreCase);
        string cacheDirectory = Path.Combine(modDirectory, "cache");
        if (Directory.Exists(cacheDirectory))
        {
            foreach (string path in Directory.GetFiles(cacheDirectory, "*.json"))
            {
                var manifest = ModOutput.LoadManifest(path);
                if (manifest != null)
                    manifests[Path.GetFileNameWithoutExtension(path)] = manifest;
            }
        }

        var previousShared = ModOutput.SharedFiles(manifests.Values).Distinct().ToList();

        // Remove avatars whose .vrm was deleted.
        foreach (var (stem, manifest) in manifests.ToList())
        {
            if (vrmFiles.Any(x => Path.GetFileNameWithoutExtension(x).Equals(stem, StringComparison.OrdinalIgnoreCase)))
                continue;

            Log($"Removing '{manifest.DisplayName}' (its .vrm is gone)");
            DeleteFiles(modDirectory, manifest.Files);
            File.Delete(ModOutput.ManifestPath(modDirectory, stem));
            manifests.Remove(stem);
        }

        GameData game = null;
        IdAllocator ids = null;
        var validIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // manifests whose IDs can be kept
        var failures = new List<string>();

        try
        {
            foreach (string vrmPath in vrmFiles)
            {
                string stem = Path.GetFileNameWithoutExtension(vrmPath);
                EnsureMaterialSettings(vrmPath);
                var settings = AvatarSettings.Load(vrmPath, stem);
                string fingerprint = Fingerprint(vrmPath, settings);

                manifests.TryGetValue(stem, out var existing);
                if (!force && existing != null && existing.Version == ModOutput.ManifestVersion &&
                    existing.Fingerprint == fingerprint &&
                    existing.Files.All(x => File.Exists(Path.Combine(modDirectory, x))))
                {
                    Log($"'{settings.Name}' is up to date");
                    continue;
                }

                sConverted = true;
                Log($"Converting {Path.GetFileName(vrmPath)} as '{settings.Name}' ({settings.Character})");
                foreach (string warning in settings.Warnings)
                    Log($"  settings file: {warning}");
                Log($"  settings: lip sync {settings.LipSync.ToString(System.Globalization.CultureInfo.InvariantCulture)}, " +
                    $"expressions {settings.Expressions.ToString(System.Globalization.CultureInfo.InvariantCulture)}, " +
                    $"blink {settings.Blink.ToString(System.Globalization.CultureInfo.InvariantCulture)}, " +
                    $"texture size {settings.MaxTextureSize}, physics {settings.Physics.Describe()}");
                try
                {
                    var character = Character.Find(settings.Character);
                    if (game == null || game.Character.Name != character.Name)
                    {
                        game?.Dispose();
                        game = GameData.Load(gameDirectory, character, Log);
                    }

                    if (ids == null)
                    {
                        // IDs used by the game and other mods; this mod's avatars keep theirs when still free.
                        ids = IdAllocator.Collect(game, modDirectory, Log);
                        foreach (var (otherStem, other) in manifests)
                        {
                            string otherPrefix = Character.Find(other.Character).Prefix;
                            if (ids.IsModuleFree(other.ModuleId) && ids.AreItemsFree(otherPrefix, other) &&
                                ids.IsCostumeFree(otherPrefix, other.CostumeId))
                            {
                                ids.Reserve(other, otherPrefix);
                                validIds.Add(otherStem);
                            }
                        }
                    }

                    int slot = existing?.Slot ?? PickSlot(stem, manifests.Values);
                    var reuse = existing != null && validIds.Contains(stem) &&
                                existing.Character.Equals(character.Name, StringComparison.OrdinalIgnoreCase)
                        ? existing
                        : null;
                    var manifest = ConvertAvatar(vrmPath, settings, slot, game, modDirectory, ids, reuse);
                    validIds.Add(stem);
                    // Re-read: the conversion may have added sections for new textures (with the defaults it used).
                    manifest.Fingerprint = Fingerprint(vrmPath, AvatarSettings.Load(vrmPath, stem));

                    if (existing != null)
                        DeleteFiles(modDirectory, existing.Files.Except(manifest.Files));

                    ModOutput.SaveManifest(ModOutput.ManifestPath(modDirectory, stem), manifest);
                    manifests[stem] = manifest;
                }
                catch (Exception e)
                {
                    Log(e.ToString());
                    failures.Add($"{Path.GetFileName(vrmPath)}: {e.Message}");
                }
            }
        }
        finally
        {
            game?.Dispose();
        }

        // Shared databases are rewritten every time from the manifests.
        var current = manifests.Values.OrderBy(x => x.Slot).ToList();
        var shared = ModOutput.WriteShared(modDirectory, current);
        var keep = ModOutput.SharedFiles(current).ToHashSet(StringComparer.OrdinalIgnoreCase);
        DeleteFiles(modDirectory, previousShared.Where(x => !keep.Contains(x)));

        Log($"{current.Count} avatar module(s) installed: {string.Join(", ", current.Select(x => $"{x.DisplayName} (module {x.ModuleId})"))}");
        if (shared.Count > 0)
            Log($"Wrote {shared.Count} shared database files");

        if (failures.Count > 0)
        {
            ShowError("Some avatars could not be converted:\n\n" + string.Join("\n", failures) +
                      $"\n\nThe other modules still work. Details are in {Path.Combine(modDirectory, "VRoidDiva.log")}");
            return 2;
        }

        return 0;
    }

    public static AvatarManifest ConvertAvatar(string vrmPath, AvatarSettings settings, int slot, GameData game,
        string modDirectory, IdAllocator ids = null, AvatarManifest reuseIds = null)
    {
        var model = VrmModel.Load(vrmPath);
        try
        {
            // Sections for textures that are new since the settings file was written (defaults).
            MaterialSettings.WriteMissing(MaterialSettings.PathFor(vrmPath), model);
        }
        catch (IOException e)
        {
            Log($"  could not update the material settings: {e.Message}");
        }
        Log($"  VRM {model.SpecVersion}, {model.Nodes.Count} nodes, {model.Primitives.Count} primitives, " +
            $"{model.SpringChains.Count} spring chains, {model.Expressions.Count} expressions");

        var character = game.Character;
        var manifest = new AvatarManifest
        {
            Version = ModOutput.ManifestVersion,
            SourceFile = Path.GetFileName(vrmPath),
            DisplayName = settings.Name,
            Character = character.Name,
            Slot = slot,
            ObjectSetName = $"{character.ObjectSetPrefix}{8000 + slot}"
        };

        if (reuseIds != null)
        {
            manifest.ModuleId = reuseIds.ModuleId;
            manifest.ItemNumber = reuseIds.ItemNumber;
            manifest.CostumeId = reuseIds.CostumeId;
        }
        else if (ids != null)
        {
            manifest.ModuleId = ids.TakeModule();
            manifest.ItemNumber = ids.TakeItem(character.Prefix);
            manifest.CostumeId = ids.TakeCostume(character.Prefix);
        }
        else
        {
            manifest.ModuleId = 1600 + slot % 400;
            manifest.ItemNumber = 8000 + slot;
            manifest.CostumeId = 500 + slot % 400;
        }

        ModOutput.FillTemplates(manifest, game);

        // Item numbers for the placeholder items that mirror the rest of the default costume.
        var reusable = reuseIds?.CoverItems.Select(x => x.Number).Where(x => x > 0).ToList() ?? new List<int>();
        for (int i = 0; i < manifest.CoverItems.Count; i++)
        {
            manifest.CoverItems[i].Number = i < reusable.Count && reusable.Count == manifest.CoverItems.Count ? reusable[i]
                : ids?.TakeItem(character.Prefix) ?? 8400 + slot * 8 + i;
        }

        Log($"  IDs: module {manifest.ModuleId}, item {manifest.ItemNumber}, costume {manifest.CostumeId} (COS_{manifest.CostumeId + 1:D3}); " +
            $"placeholder items {string.Join(", ", manifest.CoverItems.Select(x => $"{x.Number} for '{x.Source}'"))}");

        var combinations = TextureCombinations(vrmPath, model, settings);
        ConvertOptions Options(Dictionary<int, TextureChoice> textures) => new()
        {
            ObjectSetName = manifest.ObjectSetName, MaxTextureSize = settings.MaxTextureSize, LipSyncStrength = settings.LipSync,
            ExpressionStrength = settings.Expressions, BlinkStrength = settings.Blink,
            Materials = settings.Materials,
            Physics = settings.Physics,
            DiagnosticVariants = false,
            TextureChoices = textures
        };
        var converter = new AvatarConverter(model, game, Options(combinations.FirstOrDefault() ?? new()), m => Log("  " + m));
        var result = converter.Convert();
        IdAllocator.AssignObjectIds(result, manifest, ids, slot);
        AvatarConverter.SignFaces(result, manifest.ObjectSetId);
        Log($"  Object set ID {manifest.ObjectSetId}, object IDs {string.Join(", ", result.ObjectSet.Objects.Select(x => x.Id))}, " +
            $"{result.ObjectSet.TextureSet.Textures.Count} textures from ID {result.ObjectSet.TextureSet.Textures.Select(x => x.Id).DefaultIfEmpty().Min()}");
        foreach (string note in result.Notes)
            Log("  note: " + note);

        ModOutput.WriteAvatarFiles(modDirectory, manifest, result);

        // Random textures: the other versions, with the same IDs (only the pictures differ).
        manifest.Versions = 1;
        for (int v = 1; v < combinations.Count; v++)
        {
            try
            {
                var other = new AvatarConverter(model, game, Options(combinations[v]), null).Convert();
                if (!AvatarConverter.CopyIds(result, other))
                {
                    Log($"  random textures: version {v + 1} differs in more than its pictures; left out");
                    continue;
                }
                ModOutput.WriteVersion(modDirectory, manifest, other, manifest.Versions);
                manifest.Versions++;
            }
            catch (Exception e)
            {
                Log($"  random textures: version {v + 1} could not be made ({e.Message})");
            }
        }
        if (manifest.Versions > 1)
            Log($"  random textures: {manifest.Versions} versions written");
        WriteModuleImage(vrmPath, manifest, game, modDirectory, ids, reuseIds);
        Log($"  done: module {manifest.ModuleId}, object set {manifest.ObjectSetName}, " +
            $"{result.MappedBones} bones retargeted, {result.OsageChains} physics chains, lip sync {(result.LipSync ? "on" : "off")}");
        return manifest;
    }

    private static ModuleImage.Template sImageTemplate;
    private static GameData sImageTemplateGame;

    /// <summary>avatars/&lt;model&gt;.png → the module's picture on the module select screen.</summary>
    private static void WriteModuleImage(string vrmPath, AvatarManifest manifest, GameData game, string modDirectory,
        IdAllocator ids, AvatarManifest reuseIds)
    {
        string png = ModuleImage.PngPathFor(vrmPath);
        if (!File.Exists(png))
        {
            Log($"  no module image ({Path.GetFileName(png)} not found)");
            return;
        }

        if (sImageTemplateGame != game)
        {
            int stockModule = int.TryParse(manifest.ModuleTemplate.GetValueOrDefault("id"), out int id) ? id : 0;
            sImageTemplate = ModuleImage.FindTemplate(game, stockModule, m => Log("  " + m));
            sImageTemplateGame = game;
        }

        if (sImageTemplate == null)
            return;

        var previous = reuseIds?.ModuleImage;
        bool keep = previous != null && (ids == null || ids.AreSpriteIdsFree(previous));
        uint setId = keep ? previous.SetId : (uint)(ids?.TakeSpriteSet() ?? 0x7F00 + manifest.Slot);
        uint spriteId = keep ? previous.SpriteId : (uint)(ids?.TakeSprite() ?? 0x7F000 + manifest.Slot * 2);
        uint textureId = keep ? previous.TextureId : (uint)(ids?.TakeSprite() ?? 0x7F000 + manifest.Slot * 2 + 1);
        manifest.ModuleImage = ModuleImage.Write(modDirectory, png, manifest.ModuleId, sImageTemplate, setId, spriteId, textureId,
            manifest.Files, m => Log(m));
    }

    private static int PickSlot(string stem, IEnumerable<AvatarManifest> existing)
    {
        var used = existing.Select(x => x.Slot).ToHashSet();
        int slot = (int)(MurmurHash.Calculate(stem.ToLowerInvariant()) % MaxSlots);
        for (int i = 0; i < MaxSlots; i++)
        {
            int candidate = (slot + i) % MaxSlots;
            if (!used.Contains(candidate))
                return candidate;
        }

        throw new InvalidOperationException($"Too many avatars (the limit is {MaxSlots}).");
    }

    /// <summary>Creates avatars/&lt;model&gt;.materials.txt with the defaults the first time a model is seen.</summary>
    private static void EnsureMaterialSettings(string vrmPath)
    {
        string path = MaterialSettings.PathFor(vrmPath);
        bool folders = Directory.Exists(TextureVariants.FolderFor(vrmPath));
        if (File.Exists(path) && folders)
            return;
        try
        {
            var model = VrmModel.Load(vrmPath);
            if (!File.Exists(path) && MaterialSettings.WriteMissing(path, model))
                Log($"Wrote material settings: {Path.GetFileName(path)}");
            if (!folders)
            {
                int created = TextureVariants.Prepare(vrmPath, model);
                Log($"Wrote texture folders: {Path.GetFileName(TextureVariants.FolderFor(vrmPath))}\\ ({created} textures)");
            }
        }
        catch (Exception e)
        {
            Log($"Could not write the settings or texture folders of {Path.GetFileName(vrmPath)}: {e.Message}");
        }
    }

    /// <summary>The texture combinations to build (none when the texture folders offer no choice).</summary>
    private static List<Dictionary<int, TextureChoice>> TextureCombinations(string vrmPath, VrmModel model, AvatarSettings settings)
    {
        try
        {
            int created = TextureVariants.Prepare(vrmPath, model); // folders of textures new to the model
            if (created > 0)
                Log($"  {created} new texture folder(s) in {Path.GetFileName(TextureVariants.FolderFor(vrmPath))}\\");
            return TextureVariants.Combinations(vrmPath, model, settings.Materials, Random.Shared, m => Log("  " + m));
        }
        catch (Exception e)
        {
            Log($"  texture folders could not be read ({e.Message}); the model's own textures are used");
            return new List<Dictionary<int, TextureChoice>>();
        }
    }

    private static string Fingerprint(string vrmPath, AvatarSettings settings)
    {
        using var sha = SHA256.Create();
        using (var stream = File.OpenRead(vrmPath))
        {
            var hash = sha.ComputeHash(stream);
            string png = ModuleImage.PngPathFor(vrmPath);
            string image = File.Exists(png) ? System.Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(png))) : "-";
            // Texture folders: any change converts again (the random picks happen in the game).
            var (textures, _) = TextureVariants.Scan(vrmPath);
            return $"{ConverterVersion}|{settings}|{System.Convert.ToHexString(hash)}|{image}|{textures}";
        }
    }

    private static void DeleteFiles(string modDirectory, IEnumerable<string> relativePaths)
    {
        foreach (string relative in relativePaths)
        {
            try
            {
                string path = Path.Combine(modDirectory, relative);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception e)
            {
                Log($"Could not delete {relative}: {e.Message}");
            }
        }
    }
}
