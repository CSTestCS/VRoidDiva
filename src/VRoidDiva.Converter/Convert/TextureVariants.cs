using System.Security.Cryptography;
using System.Text;
using VRoidDiva.Vrm;

namespace VRoidDiva.Convert;

/// <summary>The texture picked for one of the model's images this time, and its material settings.</summary>
public sealed class TextureChoice
{
    public int Image;
    public string Key;       // the texture's section name in the material settings
    public string File;      // the picked file
    public byte[] Data;      // its encoded bytes
    public MaterialLook Look; // material settings from the picked file's .txt, or null
}

/// <summary>
/// avatars/&lt;model&gt;/&lt;texture&gt;/: one folder per texture of the model, created on the first
/// conversion with the model's own texture in it. Pictures added to a folder are alternatives: each
/// time the game starts, one of them is picked at random. A .txt with the same name as a picture
/// holds material settings (the materials.txt keys) used whenever that picture is picked.
/// </summary>
public static class TextureVariants
{
    private static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tga" };

    public static string FolderFor(string vrmPath) =>
        Path.Combine(Path.GetDirectoryName(vrmPath)!, Path.GetFileNameWithoutExtension(vrmPath));

    /// <summary>A folder name for a texture: its section name without characters a file name cannot have.</summary>
    public static string FolderName(string key)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' }).ToHashSet();
        string name = new string(key.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return name.Length == 0 ? "texture" : name;
    }

    /// <summary>The model's colour textures: image index and section name.</summary>
    public static List<(int Image, string Key)> TexturesOf(VrmModel model)
    {
        var list = new List<(int, string)>();
        foreach (var material in model.Materials.Where(x => x.BaseColorImage >= 0))
        {
            if (list.All(x => x.Item1 != material.BaseColorImage))
                list.Add((material.BaseColorImage, MaterialSettings.KeyFor(model, material)));
        }
        return list;
    }

    /// <summary>Creates the folders (with the model's own textures) that do not exist yet. Returns how many.</summary>
    public static int Prepare(string vrmPath, VrmModel model)
    {
        string root = FolderFor(vrmPath);
        int created = 0;
        foreach (var (image, key) in TexturesOf(model))
        {
            string folder = Path.Combine(root, FolderName(key));
            if (Directory.Exists(folder))
                continue;
            Directory.CreateDirectory(folder);
            var (data, mime, _) = model.Document.GetImage(image);
            string extension = mime.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || mime.Contains("jpg", StringComparison.OrdinalIgnoreCase)
                ? ".jpg"
                : ".png";
            File.WriteAllBytes(Path.Combine(folder, FolderName(key) + extension), data);
            created++;
        }
        return created;
    }

    private static List<string> Pictures(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder).Where(x => Extensions.Contains(Path.GetExtension(x).ToLowerInvariant()))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();

    /// <summary>
    /// What is in the folders, as text for the avatar's fingerprint, and whether any folder holds
    /// several pictures (then the avatar is converted again at every start, for a new pick).
    /// </summary>
    public static (string Signature, bool Random) Scan(string vrmPath)
    {
        string root = FolderFor(vrmPath);
        if (!Directory.Exists(root))
            return ("-", false);

        var text = new StringBuilder();
        bool random = false;
        foreach (string folder in Directory.GetDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var pictures = Pictures(folder);
            random |= pictures.Count > 1;
            foreach (string file in Directory.GetFiles(folder).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(file);
                text.Append($"{Path.GetFileName(folder)}/{info.Name}:{info.Length}:{info.LastWriteTimeUtc.Ticks};");
            }
        }

        return (System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))), random);
    }

    /// <summary>Most versions of one avatar built for random textures (each is a full object set file).</summary>
    public const int MaxVersions = 6;

    /// <summary>
    /// Texture combinations to build: every combination when there are at most MaxVersions,
    /// otherwise MaxVersions different random ones. The first is the one the avatar shows when
    /// VRoidDiva.dll cannot switch versions. Empty when no folder offers a choice.
    /// </summary>
    public static List<Dictionary<int, TextureChoice>> Combinations(string vrmPath, VrmModel model, MaterialSettings materials,
        Random random, Action<string> log)
    {
        var options = Candidates(vrmPath, model, materials);
        var result = new List<Dictionary<int, TextureChoice>>();
        if (options.Count == 0)
            return result;

        var images = options.Keys.OrderBy(x => x).ToList();
        long total = images.Aggregate(1L, (n, i) => Math.Min(n * options[i].Count, 1_000_000));
        if (total <= MaxVersions)
        {
            var indices = new int[images.Count];
            for (long c = 0; c < total; c++)
            {
                result.Add(images.Select((img, k) => options[img][indices[k]]).ToDictionary(x => x.Image));
                for (int k = 0; k < indices.Length && ++indices[k] == options[images[k]].Count; k++)
                    indices[k] = 0;
            }
            // A random first version, so that it changes when the switching is unavailable.
            int first = random.Next(result.Count);
            (result[0], result[first]) = (result[first], result[0]);
        }
        else
        {
            var seen = new HashSet<string>();
            for (int attempt = 0; attempt < 200 && result.Count < MaxVersions; attempt++)
            {
                var pick = images.Select(img => options[img][random.Next(options[img].Count)]).ToList();
                if (seen.Add(string.Join("|", pick.Select(x => x.File))))
                    result.Add(pick.ToDictionary(x => x.Image));
            }
        }

        foreach (var (img, list) in options.Where(x => x.Value.Count > 1).Select(x => (x.Key, x.Value)))
            log?.Invoke($"texture {list[0].Key}: {list.Count} pictures ({string.Join(", ", list.Select(x => Path.GetFileName(x.File)))})");
        if (result.Count > 1)
            log?.Invoke($"random textures: {result.Count} versions of the avatar " +
                        $"({(total <= MaxVersions ? "every combination" : $"{result.Count} of {total} combinations, picked at random")}); " +
                        "one is picked each time the game loads the avatar");
        return result;
    }

    /// <summary>Every picture of every folder that changes something, with its settings.</summary>
    private static Dictionary<int, List<TextureChoice>> Candidates(string vrmPath, VrmModel model, MaterialSettings materials)
    {
        var options = new Dictionary<int, List<TextureChoice>>();
        string root = FolderFor(vrmPath);
        foreach (var (image, key) in TexturesOf(model))
        {
            var pictures = Pictures(Path.Combine(root, FolderName(key)));
            if (pictures.Count == 0)
                continue;
            var list = new List<TextureChoice>();
            foreach (string file in pictures)
            {
                string settingsFile = Path.ChangeExtension(file, ".txt");
                byte[] data = File.ReadAllBytes(file);
                bool hasSettings = File.Exists(settingsFile);
                if (pictures.Count == 1 && !hasSettings && data.AsSpan().SequenceEqual(model.Document.GetImage(image).Data))
                    break;
                MaterialLook look = null;
                if (hasSettings)
                {
                    look = materials.For(key).Clone();
                    look.ApplyText(File.ReadAllLines(settingsFile));
                }
                list.Add(new TextureChoice { Image = image, Key = key, File = file, Data = data, Look = look });
            }
            if (list.Count > 0)
                options[image] = list;
        }
        return options;
    }

    /// <summary>
    /// Picks a picture per texture folder. A folder holding only the model's own texture, unchanged
    /// and without a .txt, needs nothing (the model's texture is used as it is).
    /// </summary>
    public static Dictionary<int, TextureChoice> Choose(string vrmPath, VrmModel model, MaterialSettings materials, Random random,
        Action<string> log)
    {
        var choices = new Dictionary<int, TextureChoice>();
        string root = FolderFor(vrmPath);
        foreach (var (image, key) in TexturesOf(model))
        {
            string folder = Path.Combine(root, FolderName(key));
            var pictures = Pictures(folder);
            if (pictures.Count == 0)
                continue;

            string file = pictures[random.Next(pictures.Count)];
            string settingsFile = Path.ChangeExtension(file, ".txt");
            byte[] data = File.ReadAllBytes(file);
            bool hasSettings = File.Exists(settingsFile);
            if (pictures.Count == 1 && !hasSettings && data.AsSpan().SequenceEqual(model.Document.GetImage(image).Data))
                continue;

            MaterialLook look = null;
            if (hasSettings)
            {
                look = materials.For(key).Clone();
                look.ApplyText(File.ReadAllLines(settingsFile));
            }

            choices[image] = new TextureChoice { Image = image, Key = key, File = file, Data = data, Look = look };
            log?.Invoke($"texture {key}: {Path.GetFileName(file)}" + (pictures.Count > 1 ? $" (picked from {pictures.Count})" : "") +
                        (look != null ? $", settings from {Path.GetFileName(settingsFile)}" : ""));
        }
        return choices;
    }
}
