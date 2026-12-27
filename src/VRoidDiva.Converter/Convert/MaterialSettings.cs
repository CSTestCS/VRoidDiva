using System.Globalization;
using System.Text;
using VRoidDiva.Vrm;

namespace VRoidDiva.Convert;

/// <summary>Look settings for the materials that use one texture (or one untextured material).</summary>
public sealed class MaterialLook
{
    public string Shader = "auto"; // auto, skin, cloth, hair, item
    public float Gloss = -1;       // highlight strength 0..1 (negative: shader default)
    public float Sharpness = 0.5f; // 0 = wide soft highlight .. 1 = small sharp highlight
    public float Brightness = 1;   // multiplies the texture colour
    public string Transparency = "auto"; // auto (as the VRM says), opaque, cutout, blend
    public float Opacity = 1;      // 1 = solid; below 1 the whole material is see-through (blend)

    public static readonly string[] Shaders = { "auto", "skin", "cloth", "hair", "item" };
    public static readonly string[] Transparencies = { "auto", "opaque", "cutout", "blend" };

    public MaterialLook Clone() => (MaterialLook)MemberwiseClone();

    /// <summary>Applies one "name = value" line; false if the name is not a material setting.</summary>
    public bool Apply(string name, string value)
    {
        bool number = float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float f);
        switch (name)
        {
            case "shader":
                if (Shaders.Contains(value.ToLowerInvariant()))
                    Shader = value.ToLowerInvariant();
                return true;
            case "gloss":
                if (number)
                    Gloss = Math.Clamp(f, 0, 1);
                return true;
            case "sharpness":
                if (number)
                    Sharpness = Math.Clamp(f, 0, 1);
                return true;
            case "brightness":
                if (number)
                    Brightness = Math.Clamp(f, 0, 2);
                return true;
            case "transparency":
                if (Transparencies.Contains(value.ToLowerInvariant()))
                    Transparency = value.ToLowerInvariant();
                return true;
            case "opacity":
                if (number)
                    Opacity = Math.Clamp(f, 0, 1);
                return true;
        }
        return false;
    }

    /// <summary>Applies the "name = value" lines of a text (# starts a comment).</summary>
    public void ApplyText(IEnumerable<string> lines)
    {
        foreach (string raw in lines)
        {
            string line = raw;
            int comment = line.IndexOf('#');
            if (comment >= 0)
                line = line[..comment];
            int equals = line.IndexOf('=');
            if (equals <= 0)
                continue;
            Apply(line[..equals].Trim().ToLowerInvariant(), VRoidDiva.AvatarSettings.CleanValue(line[(equals + 1)..], true));
        }
    }

    /// <summary>Default highlight strength: a little for skin, more for hair; much lower than the
    /// stock materials, which limit their highlights with specular textures that VRoid models lack.</summary>
    public static float DefaultGloss(string shaderName) => shaderName switch
    {
        "SKIN" => 0.05f,
        "HAIR" => 0.2f,
        _ => 0.1f
    };

    public string Canonical() => string.Create(CultureInfo.InvariantCulture,
        $"{Shader},{Gloss:0.###},{Sharpness:0.###},{Brightness:0.###},{Transparency},{Opacity:0.###}");
}

/// <summary>
/// avatars/&lt;model&gt;.materials.txt: one section per texture, created with the defaults the
/// first time the avatar is converted, and read on every conversion.
/// </summary>
public sealed class MaterialSettings
{
    private readonly Dictionary<string, MaterialLook> mLooks = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, MaterialLook> Looks => mLooks;

    public static string PathFor(string vrmPath) =>
        Path.Combine(Path.GetDirectoryName(vrmPath)!, Path.GetFileNameWithoutExtension(vrmPath) + ".materials.txt");

    /// <summary>The section a material belongs to: its colour texture's name, or the material's own name.</summary>
    public static string KeyFor(VrmModel model, VrmMaterial material)
    {
        if (material.BaseColorImage >= 0)
        {
            var (_, _, name) = model.Document.GetImage(material.BaseColorImage);
            return Clean(name);
        }

        return "material " + Clean(material.Name);
    }

    /// <summary>The shader picked when the setting is "auto", from the material's name.</summary>
    public static string AutoShader(string materialName)
    {
        string name = materialName.ToUpperInvariant();
        bool skin = (name.Contains("SKIN") || name.Contains("FACE_") || name.Contains("_FACE") || name.Contains("BODY_") ||
                     name.Contains("_BODY")) && !name.Contains("CLOTH");
        return skin ? "SKIN" : "CLOTH";
    }

    public MaterialLook For(string key) => mLooks.TryGetValue(key, out var look) ? look : new MaterialLook();

    /// <summary>Text that changes whenever a setting changes (part of the avatar's fingerprint).</summary>
    public string Canonical() =>
        string.Join(";", mLooks.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => $"{x.Key}={x.Value.Canonical()}"));

    public static MaterialSettings Load(string path)
    {
        var settings = new MaterialSettings();
        if (!File.Exists(path))
            return settings;

        MaterialLook current = null;
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw;
            int comment = line.IndexOf('#');
            if (comment >= 0)
                line = line[..comment];
            line = line.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                string key = line[1..^1].Trim();
                current = new MaterialLook();
                settings.mLooks[key] = current;
                continue;
            }

            int equals = line.IndexOf('=');
            if (current == null || equals <= 0)
                continue;

            current.Apply(line[..equals].Trim().ToLowerInvariant(), VRoidDiva.AvatarSettings.CleanValue(line[(equals + 1)..], true));
        }

        return settings;
    }

    /// <summary>
    /// Creates the file with a section per texture of the model, or adds sections for textures
    /// that are new since it was written. Existing values are never changed.
    /// </summary>
    public static bool WriteMissing(string path, VrmModel model)
    {
        var existing = Load(path);
        var sections = new List<(string Key, List<string> Materials, string Shader)>();
        foreach (var material in model.Materials)
        {
            string key = KeyFor(model, material);
            var section = sections.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (section.Key == null)
            {
                section = (key, new List<string>(), AutoShader(material.Name));
                sections.Add(section);
            }

            section.Materials.Add(material.Name);
        }

        var missing = sections.Where(x => !existing.Looks.ContainsKey(x.Key)).ToList();
        if (missing.Count == 0)
            return false;

        var text = new StringBuilder();
        if (!File.Exists(path))
        {
            text.AppendLine($"# Material settings for {Path.GetFileNameWithoutExtension(path).Replace(".materials", "")}.vrm, one section per texture.");
            text.AppendLine("# Change the values, save this file and start the game: the avatar is converted again.");
            text.AppendLine("#");
            text.AppendLine("#   shader     = auto, skin, cloth, hair or item (auto picks skin or cloth from the material name)");
            text.AppendLine("#   gloss      = strength of the shiny highlight: 0 = matte, 1 = very shiny");
            text.AppendLine("#   sharpness  = 0 = wide, soft highlight; 1 = small, sharp highlight");
            text.AppendLine("#   brightness = multiplies the texture colour: 1 = unchanged, 0.8 = darker, 1.2 = lighter");
            text.AppendLine("#   transparency = auto (as the model says), opaque, cutout (see-through where the texture is) or blend (smooth)");
            text.AppendLine("#   opacity    = 1 = solid, 0.5 = half see-through (the whole material)");
            text.AppendLine("#");
            text.AppendLine("# Delete a section (or this file) to go back to the defaults.");
        }

        foreach (var (key, materials, shader) in missing)
        {
            text.AppendLine();
            text.AppendLine($"[{key}]");
            text.AppendLine($"# used by: {string.Join(", ", materials)} (auto shader: {shader.ToLowerInvariant()})");
            text.AppendLine("shader = auto");
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"gloss = {MaterialLook.DefaultGloss(shader):0.###}"));
            text.AppendLine("sharpness = 0.5");
            text.AppendLine("brightness = 1");
            text.AppendLine("transparency = auto");
            text.AppendLine("opacity = 1");
        }

        File.AppendAllText(path, text.ToString(), new UTF8Encoding(false));
        return true;
    }

    private static string Clean(string name) =>
        new string(name.Where(c => c != '[' && c != ']' && c != '#' && c != '=' && !char.IsControl(c)).ToArray()).Trim();
}
