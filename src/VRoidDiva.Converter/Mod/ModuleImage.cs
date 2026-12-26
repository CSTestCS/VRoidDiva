using System.Numerics;
using System.Text.RegularExpressions;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;
using MikuMikuLibrary.Textures;
using VRoidDiva.Convert;
using VRoidDiva.Game;

namespace VRoidDiva.Mod;

/// <summary>What the shared sprite database needs to list an avatar's module image.</summary>
public sealed class ModuleImageInfo
{
    public uint SetId { get; set; }
    public string SetName { get; set; }      // e.g. SPR_SEL_MD661CMN
    public string FileName { get; set; }     // e.g. spr_sel_md661cmn.bin (inside the farc)
    public uint SpriteId { get; set; }
    public string SpriteName { get; set; }   // e.g. SPR_SEL_MD661CMN_MD_IMG
    public uint TextureId { get; set; }
    public string TextureName { get; set; }
    public string SprDbPath { get; set; }    // e.g. rom/2d/mod_spr_db.bin
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>
/// The module select image. Mega Mix+ looks a module's picture up by name: sprite set
/// SPR_SEL_MD&lt;id&gt;CMN, sprite ..._MD_IMG. The size, resolution mode and naming are copied from
/// a stock module's image in the player's own game, and avatars/&lt;model&gt;.png is fitted into it.
/// </summary>
public static class ModuleImage
{
    public sealed class Template
    {
        public string StockSetName;   // SPR_SEL_MD000CMN
        public string StockToken;     // MD000
        public bool ThreeDigits;      // ids written with at least 3 digits
        public string FarcDirectory;  // rom/2d
        public string SprDbPath;      // rom/2d/spr_db.bin
        public string StockFileName;  // spr_sel_md000cmn.bin
        public string SpriteNameInSet; // name inside the set file
        public string DbSpriteName;   // name in the database
        public string DbTextureName;
        public int Width, Height;
        public ResolutionMode Mode;
        public BinaryFormat Format;
        public Endianness Endianness;
    }

    private static readonly Regex CommonSet = new(@"^SPR_SEL_MD(\d+)CMN$", RegexOptions.IgnoreCase);

    public static string PngPathFor(string vrmPath) => Path.ChangeExtension(vrmPath, ".png");

    /// <summary>Finds a stock module image to copy (preferably the given module's), or null.</summary>
    public static Template FindTemplate(GameData game, int preferredModuleId, Action<string> log)
    {
        string dbPath = game.FindRomPath("spr_db.bin", null);
        var dbBytes = dbPath != null ? game.ReadFile(dbPath) : null;
        if (dbBytes == null)
        {
            log?.Invoke("Module images: the game's sprite database (spr_db.bin) was not found");
            return null;
        }

        SpriteDatabase database;
        try
        {
            database = BinaryFile.Load<SpriteDatabase>(new MemoryStream(dbBytes));
        }
        catch (Exception e)
        {
            log?.Invoke($"Module images: could not read {dbPath}: {e.Message}");
            return null;
        }

        var candidates = database.SpriteSets.Where(x => CommonSet.IsMatch(x.Name))
            .OrderBy(x => int.Parse(CommonSet.Match(x.Name).Groups[1].Value) == preferredModuleId ? 0 : 1)
            .ThenBy(x => int.Parse(CommonSet.Match(x.Name).Groups[1].Value))
            .Take(25);

        foreach (var info in candidates)
        {
            var spriteInfo = info.Sprites.FirstOrDefault(x => x.Name.EndsWith("_MD_IMG", StringComparison.OrdinalIgnoreCase)) ??
                             info.Sprites.FirstOrDefault(x => x.Name.Contains("MD_IMG", StringComparison.OrdinalIgnoreCase));
            if (spriteInfo == null || string.IsNullOrEmpty(info.FileName))
                continue;

            string farcName = Path.ChangeExtension(info.FileName, ".farc");
            string farcPath = game.FindRomPath(farcName, null);
            var setBytes = farcPath != null ? game.ReadArchiveEntry(farcPath, info.FileName) : null;
            if (setBytes == null)
                continue;

            SpriteSet set;
            try
            {
                set = BinaryFile.Load<SpriteSet>(new MemoryStream(setBytes));
            }
            catch
            {
                continue;
            }

            if (spriteInfo.Index >= set.Sprites.Count)
                continue;
            var sprite = set.Sprites[spriteInfo.Index];
            if (sprite.Width < 8 || sprite.Height < 8)
                continue;

            string digits = CommonSet.Match(info.Name).Groups[1].Value;
            var textureInfo = info.Textures.FirstOrDefault(x => x.Index == sprite.TextureIndex) ?? info.Textures.FirstOrDefault();
            var template = new Template
            {
                StockSetName = info.Name,
                StockToken = "MD" + digits,
                ThreeDigits = digits.Length >= 3 && digits.StartsWith('0'),
                FarcDirectory = Path.GetDirectoryName(farcPath)!.Replace('\\', '/'),
                SprDbPath = dbPath,
                StockFileName = info.FileName,
                SpriteNameInSet = sprite.Name,
                DbSpriteName = spriteInfo.Name,
                DbTextureName = textureInfo?.Name,
                Width = (int)MathF.Round(sprite.Width),
                Height = (int)MathF.Round(sprite.Height),
                Mode = sprite.ResolutionMode,
                Format = set.Format,
                Endianness = set.Endianness
            };
            log?.Invoke($"Module images: {template.Width} x {template.Height} pixels (copied from {info.Name}, mode {template.Mode})");
            return template;
        }

        log?.Invoke("Module images: no stock module image could be read; module images are skipped");
        return null;
    }

    private static string Token(Template template, int moduleId) =>
        "MD" + (template.ThreeDigits ? moduleId.ToString("D3") : moduleId.ToString());

    /// <summary>Replaces the stock module's token (MD000) with ours, keeping the case of each name.</summary>
    private static string Rename(string stockName, Template template, int moduleId)
    {
        if (stockName == null)
            return null;
        string token = Token(template, moduleId);
        return Regex.Replace(stockName, Regex.Escape(template.StockToken),
            m => m.Value.Any(char.IsLower) ? token.ToLowerInvariant() : token, RegexOptions.IgnoreCase);
    }

    /// <summary>Writes the module's sprite set archive and returns its database entry (or null).</summary>
    public static ModuleImageInfo Write(string modDirectory, string pngPath, int moduleId, Template template,
        uint setId, uint spriteId, uint textureId, List<string> files, Action<string> log)
    {
        RgbaImage source;
        try
        {
            source = RgbaImage.Decode(File.ReadAllBytes(pngPath));
        }
        catch (Exception e)
        {
            log?.Invoke($"  module image {Path.GetFileName(pngPath)} could not be read: {e.Message}");
            return null;
        }

        int width = template.Width, height = template.Height;
        int textureWidth = (width + 3) & ~3, textureHeight = (height + 3) & ~3; // whole compression blocks

        // Fitted (no cropping), placed at the top left of the texture, stored upside down like every sprite texture.
        var fitted = source.FitInto(width, height);
        var canvas = new RgbaImage(textureWidth, textureHeight);
        for (int y = 0; y < height; y++)
            Buffer.BlockCopy(fitted.Pixels, y * width * 4, canvas.Pixels, y * textureWidth * 4, width * 4);

        var info = new ModuleImageInfo
        {
            SetId = setId,
            SetName = Rename(template.StockSetName, template, moduleId),
            FileName = Rename(template.StockFileName, template, moduleId),
            SpriteId = spriteId,
            SpriteName = Rename(template.DbSpriteName, template, moduleId),
            TextureId = textureId,
            TextureName = Rename(template.DbTextureName, template, moduleId) ?? $"{Rename(template.StockSetName, template, moduleId)}_TEX0",
            SprDbPath = ModPathOf(template.SprDbPath),
            Width = width,
            Height = height
        };

        var texture = TextureBuilder.Build(canvas.FlippedVertically(), info.TextureName, textureId, 4096, fitted.HasTransparency(), mipmaps: false);
        var set = new SpriteSet { Format = template.Format, Endianness = template.Endianness };
        set.TextureSet.Format = template.Format;
        set.TextureSet.Endianness = template.Endianness;
        set.TextureSet.Textures.Add(texture);
        set.Sprites.Add(new Sprite
        {
            Name = Rename(template.SpriteNameInSet, template, moduleId),
            ResolutionMode = template.Mode,
            TextureIndex = 0,
            X = 0,
            Y = 0,
            Width = width,
            Height = height,
            RectangleBegin = Vector2.Zero,
            RectangleEnd = new Vector2((float)width / textureWidth, (float)height / textureHeight)
        });

        var stream = new MemoryStream();
        set.Save(stream, true);
        string farcRelative = $"{template.FarcDirectory}/{Path.ChangeExtension(info.FileName, ".farc")}";
        ModOutput.WriteFarc(Path.Combine(modDirectory, farcRelative), (info.FileName, stream));
        files.Add(farcRelative);

        log?.Invoke($"  module image: {Path.GetFileName(pngPath)} ({source.Width} x {source.Height}) fitted into {width} x {height} as {info.SetName}");
        return info;
    }

    private static string ModPathOf(string romPath)
    {
        string directory = Path.GetDirectoryName(romPath)!.Replace('\\', '/');
        return $"{directory}/mod_{Path.GetFileName(romPath)}";
    }

    /// <summary>The DIVA Mod Loader sprite database listing every avatar's module image.</summary>
    public static void WriteDatabase(string path, IEnumerable<ModuleImageInfo> images)
    {
        var database = new SpriteDatabase { Format = BinaryFormat.FT };
        foreach (var image in images)
        {
            var set = new SpriteSetInfo { Id = image.SetId, Name = image.SetName, FileName = image.FileName };
            set.Sprites.Add(new SpriteInfo { Id = image.SpriteId, Name = image.SpriteName, Index = 0 });
            set.Textures.Add(new SpriteTextureInfo { Id = image.TextureId, Name = image.TextureName, Index = 0 });
            database.SpriteSets.Add(set);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        database.Save(stream, true);
    }
}
